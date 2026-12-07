using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AiReap.Application.Common;
using AiReap.Domain.Enums;
using AiReap.Tests.SrsEval;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AiReap.Tests;

// SRS versions through the API on SQL Server (a disposable test database - TestHost refuses any other): the
// endpoints, their access rules, and what only the database enforces - unique version numbers, one pending version
// per document, the version check constraint, the self-referencing foreign key and project deletion with versions.
// Documents are built in memory (PdfFixtureBuilder); no AI provider is called. The documents are synthetic, not
// the real Nurse Route SRS or its (unavailable) extended version.
[Trait("Category", "SrsVersions")]
public class SrsVersionSqlTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aireap-srs-versions-" + Guid.NewGuid().ToString("N"));
    private readonly TestHost _host;
    private ApiUser _ba = null!, _reviewer = null!, _dev = null!, _outsider = null!;

    public SrsVersionSqlTests()
    {
        _host = new TestHost(settings: new Dictionary<string, string>
        {
            ["OriginalDocuments:RootPath"] = _root,
            ["OriginalDocuments:CleanupIntervalMinutes"] = "0",
            ["OriginalDocuments:MaxUploadBytes"] = (256 * 1024).ToString(),
        });
    }

    public async Task InitializeAsync()
    {
        _ba = await _host.RegisterAsync("BusinessAnalyst");
        _reviewer = await _host.RegisterAsync("Reviewer");
        _dev = await _host.RegisterAsync("Developer");
        _outsider = await _host.RegisterAsync("BusinessAnalyst");
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static byte[] Pdf(params string[] lines) => PdfFixtureBuilder.Text(new[] { (IReadOnlyList<string>)lines });

    private static readonly byte[] V1 = Pdf("1. Visits", "VS-01 A nurse shall see the day's visits.");
    private static readonly byte[] V2 = Pdf("1. Visits", "VS-01 A nurse shall see the day's visits and their order.", "RO-01 Propose the shortest order.");
    private static readonly byte[] V3 = Pdf("1. Visits", "VS-01 A nurse shall see the day's visits and their order.", "RO-01 Propose the shortest order.", "RO-02 Re-plan on delay.");

    private static string Id(JsonNode? n) => n!["id"]!.GetValue<string>();

    private async Task<string> ProjectAsync()
    {
        var (status, project) = await _ba.PostAsync("/api/projects", new { name = "Nurse Route (synthetic)", description = "d" });
        Assert.Equal(201, status);
        var projectId = Id(project);
        foreach (var member in new[] { _reviewer, _dev })
        {
            Assert.InRange((await _host.AddMemberAsync(_ba, projectId, member)).Status, 200, 201);
        }

        return projectId;
    }

    private static async Task<(int Status, JsonNode? Body)> PostFileAsync(ApiUser user, string path, string fileName, byte[] content)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(fileName.EndsWith(".txt") ? "text/plain" : "application/pdf");
        form.Add(file, "file", fileName);
        var response = await user.Http.PostAsync(path, form);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? body = null;
        try { body = text.Length > 0 ? JsonNode.Parse(text) : null; } catch (System.Text.Json.JsonException) { body = JsonValue.Create(text); }
        return ((int)response.StatusCode, body);
    }

    private async Task<string> UploadV1Async(string projectId)
    {
        var (status, created) = await PostFileAsync(_ba, $"/api/projects/{projectId}/requirement-sources/upload", "SRS.pdf", V1);
        Assert.Equal(201, status);
        return Id(created);
    }

    private static Task<(int Status, JsonNode? Body)> UploadVersionAsync(ApiUser user, string sourceId, string fileName, byte[] content) =>
        PostFileAsync(user, $"/api/requirement-sources/{sourceId}/versions", fileName, content);

    [Fact]
    public async Task V2_is_uploaded_into_the_same_document_and_v1_stays_exactly_as_it_was()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);
        var v1Before = (await _ba.GetAsync($"/api/requirement-sources/{v1}")).Body!.ToJsonString();
        var v1Row = $"SELECT COUNT(*) FROM RequirementSources WHERE Id = '{v1}' AND DocumentGroupId IS NULL AND VersionNumber IS NULL AND ProcessingStatus IS NULL";
        Assert.Equal(1, await _host.ScalarAsync(v1Row));

        var (status, document) = await UploadVersionAsync(_ba, v1, "SRS v2.pdf", V2);

        Assert.Equal(201, status);
        Assert.Equal(v1, document!["documentId"]!.GetValue<string>());
        var versions = document["versions"]!.AsArray();
        Assert.Equal([1, 2], versions.Select(v => v!["versionNumber"]!.GetValue<int>()));
        Assert.Equal(0, versions[1]!["status"]!.GetValue<int>()); // Uploaded
        Assert.Equal(v1, document["latestComparedVersionId"]!.GetValue<string>()); // not compared yet
        Assert.Equal(v1, document["activeBaselineVersionId"]!.GetValue<string>()); // and never the baseline by upload
        var v2 = versions[1]!["sourceId"]!.GetValue<string>();
        Assert.Equal(v2, document["pendingVersionId"]!.GetValue<string>());

        // V1 unchanged, through the API and in the table; V2 is a separate row in the same project.
        Assert.Equal(v1Before, (await _ba.GetAsync($"/api/requirement-sources/{v1}")).Body!.ToJsonString());
        Assert.Equal(1, await _host.ScalarAsync(v1Row));
        Assert.Equal(1, await _host.ScalarAsync(
            $"SELECT COUNT(*) FROM RequirementSources WHERE Id = '{v2}' AND ProjectId = '{projectId}' AND DocumentGroupId = '{v1}' AND VersionNumber = 2 AND ProcessingStatus = 0"));
        Assert.Equal(1, await _host.ScalarAsync("SELECT COUNT(*) FROM Projects"));

        // Both originals are still served.
        foreach (var (id, bytes) in new[] { (v1, V1), (v2, V2) })
        {
            using var response = await _reviewer.Http.GetAsync($"/api/requirement-sources/{id}/original");
            Assert.Equal(200, (int)response.StatusCode);
            Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
        }

        // The project's source list tells the versions apart.
        var sources = (await _ba.GetAsync($"/api/projects/{projectId}/requirement-sources")).Body!.AsArray();
        Assert.Equal(2, sources.Single(s => Id(s) == v2)!["versionNumber"]!.GetValue<int>());
        Assert.Equal(1, sources.Single(s => Id(s) == v1)!["versionNumber"]!.GetValue<int>());
    }

    [Fact]
    public async Task Duplicates_and_a_second_pending_version_are_refused_with_409_and_nothing_is_saved()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);

        var (sameFile, sameFileBody) = await UploadVersionAsync(_ba, v1, "copy.pdf", V1);
        Assert.Equal(409, sameFile);
        Assert.Contains("identical to version 1", sameFileBody!["detail"]!.GetValue<string>());

        Assert.Equal(201, (await UploadVersionAsync(_ba, v1, "v2.pdf", V2)).Status);
        var (pending, pendingBody) = await UploadVersionAsync(_ba, v1, "v3.pdf", V3);
        Assert.Equal(409, pending);
        Assert.Contains("still waiting to be processed", pendingBody!["detail"]!.GetValue<string>());

        Assert.Equal(2, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE ProjectId = '{projectId}'"));
        Assert.Equal(2, await _host.ScalarAsync("SELECT COUNT(*) FROM RequirementSourceFiles"));
    }

    [Fact]
    public async Task Withdraw_then_upload_gets_the_next_number_and_the_withdrawn_version_is_kept()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);
        var v2 = (await UploadVersionAsync(_ba, v1, "v2.pdf", V2)).Body!["versions"]![1]!["sourceId"]!.GetValue<string>();

        Assert.Equal(403, (await _reviewer.PostAsync($"/api/requirement-sources/{v2}/withdraw-version", new { reason = "x" })).Status);
        var (withdrawn, body) = await _ba.PostAsync($"/api/requirement-sources/{v2}/withdraw-version", new { reason = "Wrong draft" });
        Assert.Equal(200, withdrawn);
        Assert.Equal(4, body!["versions"]![1]!["status"]!.GetValue<int>());
        Assert.Equal(409, (await _ba.PostAsync($"/api/requirement-sources/{v1}/withdraw-version", new { })).Status);

        var (again, document) = await UploadVersionAsync(_ba, v1, "v2-again.pdf", V2);
        Assert.Equal(201, again);
        Assert.Equal([1, 2, 3], document!["versions"]!.AsArray().Select(v => v!["versionNumber"]!.GetValue<int>()));
        Assert.Equal(3, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE ProjectId = '{projectId}'"));
    }

    [Fact]
    public async Task Access_follows_the_raw_source_rules()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);

        Assert.Equal(200, (await _reviewer.GetAsync($"/api/requirement-sources/{v1}/versions")).Status);
        Assert.Equal(403, (await _dev.GetAsync($"/api/requirement-sources/{v1}/versions")).Status);
        Assert.Equal(404, (await _outsider.GetAsync($"/api/requirement-sources/{v1}/versions")).Status);
        Assert.Equal(404, (await _ba.GetAsync($"/api/requirement-sources/{Guid.NewGuid()}/versions")).Status);
        Assert.Equal(404, (await UploadVersionAsync(_outsider, v1, "v2.pdf", V2)).Status);
        Assert.Equal(403, (await UploadVersionAsync(_reviewer, v1, "v2.pdf", V2)).Status); // writers only
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE ProjectId = '{projectId}'"));
    }

    [Fact]
    public async Task Upload_checks_are_the_same_as_for_any_upload()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);

        Assert.Equal(400, (await UploadVersionAsync(_ba, v1, "v2.exe", V2)).Status);
        Assert.Equal(400, (await UploadVersionAsync(_ba, v1, "v2.pdf", "not a pdf"u8.ToArray())).Status);
        Assert.Equal(413, (await UploadVersionAsync(_ba, v1, "big.pdf", new byte[300 * 1024])).Status);
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE ProjectId = '{projectId}'"));
    }

    [Fact]
    public async Task A_later_version_cannot_be_analysed_or_generated_from_as_a_separate_source()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);
        var v2 = (await UploadVersionAsync(_ba, v1, "v2.pdf", V2)).Body!["versions"]![1]!["sourceId"]!.GetValue<string>();

        foreach (var path in new[]
        {
            "analyze?regenerate=true", "generate-requirements", "generate-user-stories", "generate-business-rules", "analyze-quality",
            "generate-design", "generate-data-entities", "generate-api-specs", "generate-tasks"
        })
        {
            var (status, body) = await _ba.PostAsync($"/api/requirement-sources/{v2}/{path}");
            Assert.True(status == 409, $"{path}: {status} {body?.ToJsonString()}");
        }

        Assert.Equal(409, (await _ba.PostAsync("/api/agent-runs", new { requirementSourceId = v2 })).Status);
        Assert.Empty(_host.Ai.UserPrompts); // no AI call
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE RequirementSourceId = '{v2}'"));
    }

    // Lifecycle readiness and evidence: a later version - pending, failed, withdrawn or processed - is the same document
    // again. The lifecycle state (exit checks, their details, readiness, gaps) reads exactly as with version 1 alone.
    [Fact]
    public async Task Versions_in_any_status_leave_lifecycle_readiness_and_evidence_counts_unchanged()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);
        // Requirements Gathering, where "raw requirements captured" is an exit check (test database only).
        await _host.ExecuteAsync($"UPDATE Projects SET Status = 1 WHERE Id = '{projectId}'");

        async Task<string> LifecycleAsync()
        {
            var (status, state) = await _ba.GetAsync($"/api/projects/{projectId}/lifecycle");
            Assert.Equal(200, status);
            var raw = state!["exitChecks"]!.AsArray().Single(c => c!["label"]!.GetValue<string>() == "Raw requirements captured")!;
            Assert.True(raw["passed"]!.GetValue<bool>());
            Assert.Equal("1 requirement source(s) recorded.", raw["detail"]!.GetValue<string>());
            return new JsonObject
            {
                ["exitChecks"] = state["exitChecks"]!.DeepClone(),
                ["readyToAdvance"] = state["readyToAdvance"]!.DeepClone(),
                ["evidenceGaps"] = state["evidenceGaps"]!.DeepClone(),
                ["status"] = state["status"]!.DeepClone(),
            }.ToJsonString();
        }

        var before = await LifecycleAsync();
        var v2 = (await UploadVersionAsync(_ba, v1, "v2.pdf", V2)).Body!["versions"]![1]!["sourceId"]!.GetValue<string>();
        Assert.Equal(before, await LifecycleAsync()); // pending (Uploaded)

        foreach (var status in new[] { 1, 3, 2 }) // Processing, Failed, Processed (set directly; phase 2 sets them)
        {
            await _host.ExecuteAsync($"UPDATE RequirementSources SET ProcessingStatus = {status} WHERE Id = '{v2}'");
            Assert.Equal(before, await LifecycleAsync());
        }

        await _host.ExecuteAsync($"UPDATE RequirementSources SET ProcessingStatus = 0 WHERE Id = '{v2}'");
        Assert.Equal(200, (await _ba.PostAsync($"/api/requirement-sources/{v2}/withdraw-version", new { reason = "x" })).Status);
        Assert.Equal(before, await LifecycleAsync()); // withdrawn
    }

    // The lifecycle review keeps every upload in the history, but counts documents, not versions, as sources added.
    [Fact]
    public async Task The_lifecycle_review_lists_versions_as_uploads_of_the_same_document()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);
        var v2 = (await UploadVersionAsync(_ba, v1, "v2.pdf", V2)).Body!["versions"]![1]!["sourceId"]!.GetValue<string>();
        await _ba.PostAsync($"/api/requirement-sources/{v2}/withdraw-version", new { reason = "x" });

        var (status, review) = await _ba.GetAsync($"/api/projects/{projectId}/lifecycle-review");

        Assert.Equal(200, status);
        var sources = review!["requirementSources"]!.AsArray();
        Assert.Equal([1, 2], sources.Select(s => s!["versionNumber"]!.GetValue<int>()));
        Assert.Equal(4, sources[1]!["versionStatus"]!.GetValue<int>()); // withdrawn, still in the history
        Assert.Equal(1, review["stages"]!.AsArray().Sum(s => s!["activity"]?["requirementSourcesAdded"]?.GetValue<int>() ?? 0));
        var titles = review["timeline"]!.AsArray().Select(t => t!["title"]!.GetValue<string>()).ToList();
        Assert.Single(titles, t => t == "Requirement source added");
        Assert.Single(titles, t => t == "SRS version 2 uploaded");
    }

    // ADR-004 §Concurrency: the Uploaded -> Processing transition (phase 2) and a withdrawal are both made from the status
    // the caller read, so when they race exactly one wins. Two real EF contexts on SQL Server, in both orders.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Processing_start_and_withdrawal_cannot_both_succeed(bool processingFirst)
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);
        var v2 = Guid.Parse((await UploadVersionAsync(_ba, v1, "v2.pdf", V2)).Body!["versions"]![1]!["sourceId"]!.GetValue<string>());

        AiReap.Infrastructure.Persistence.AiReapDbContext Context() => new(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<AiReap.Infrastructure.Persistence.AiReapDbContext>()
                .UseSqlServer(_host.ConnectionString).Options);

        await using var processing = Context();
        await using var withdrawal = Context();
        // Both read the version while it is Uploaded.
        var asSeenByProcessing = await processing.RequirementSources.SingleAsync(s => s.Id == v2);
        var asSeenByWithdrawal = await withdrawal.RequirementSources.SingleAsync(s => s.Id == v2);
        Assert.Equal(AiReap.Domain.Enums.SrsVersionStatus.Uploaded, asSeenByProcessing.ProcessingStatus);
        Assert.Equal(AiReap.Domain.Enums.SrsVersionStatus.Uploaded, asSeenByWithdrawal.ProcessingStatus);

        asSeenByProcessing.ProcessingStatus = AiReap.Domain.Enums.SrsVersionStatus.Processing;
        asSeenByWithdrawal.ProcessingStatus = AiReap.Domain.Enums.SrsVersionStatus.Withdrawn;
        var (first, second) = processingFirst ? (processing, withdrawal) : (withdrawal, processing);

        await first.SaveChangesAsync();
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() => second.SaveChangesAsync());

        var expected = processingFirst ? 1 : 4; // Processing or Withdrawn - never both, never overwritten
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE Id = '{v2}' AND ProcessingStatus = {expected}"));

        // Through the API: a withdrawal of a version processing has claimed is refused, and the claim stands.
        if (processingFirst)
        {
            Assert.Equal(409, (await _ba.PostAsync($"/api/requirement-sources/{v2}/withdraw-version", new { })).Status);
            Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE Id = '{v2}' AND ProcessingStatus = 1"));
        }
    }

    // ---- phase 2: extraction into staging and comparison (synthetic documents, scripted AI) ------------------

    private const string ExtractionMarker = "EXTRACT the requirements it states";

    private const string P2V1 = "1. Visit list\nID Requirement Priority\nGUI-VS-01 A nurse shall see the day's visits in time order.\nM\nGUI-VS-02 Each visit shall show the patient address.\nM\n";
    private const string P2V2 = "1. Visit list\nID Requirement Priority\nGUI-VS-01 A nurse shall see the day's visits in time order.\nM\nGUI-VS-02 Each visit shall show the patient address and phone number.\nM\nGUI-RO-01 The planner shall propose the shortest visiting order.\nS\n";

    private static string Fr(string id, string text, string priority) => new JsonObject
    {
        ["title"] = text.Length > 40 ? text[..40] : text, ["actor"] = "Nurse", ["priority"] = "High", ["originalId"] = id, ["originalText"] = text,
        ["originalPriority"] = priority, ["description"] = text, ["expectedResult"] = text, ["sourceIds"] = new JsonArray(id),
        ["requirementOrigin"] = "explicit",
        ["evidence"] = new JsonArray(new JsonObject { ["from"] = "srs", ["quote"] = text, ["sourceId"] = id }),
    }.ToJsonString();

    private static string Response(params string[] frs) =>
        $"{{\"functionalRequirements\":[{string.Join(",", frs)}],\"nonFunctionalRequirements\":[],\"statedAcceptanceCriteria\":[]}}";

    private static readonly string P2V1Response = Response(
        Fr("GUI-VS-01", "A nurse shall see the day's visits in time order.", "M"), Fr("GUI-VS-02", "Each visit shall show the patient address.", "M"));

    private static readonly string P2V2Response = Response(
        Fr("GUI-VS-01", "A nurse shall see the day's visits in time order.", "M"),
        Fr("GUI-VS-02", "Each visit shall show the patient address and phone number.", "M"),
        Fr("GUI-RO-01", "The planner shall propose the shortest visiting order.", "S"));

    // A project whose version 1 was extracted the ordinary way (2 FRs), with version 2 uploaded (not yet compared).
    private async Task<(string ProjectId, string V1, string V2)> ExtractedProjectWithV2Async()
    {
        var projectId = await ProjectAsync();
        var (_, created) = await PostFileAsync(_ba, $"/api/projects/{projectId}/requirement-sources/upload", "SRS.txt", Encoding.UTF8.GetBytes(P2V1));
        var v1 = Id(created);
        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, P2V1Response);
        var (extracted, body) = await _ba.PostAsync($"/api/requirement-sources/{v1}/generate-requirements");
        Assert.True(extracted == 200, body?.ToJsonString());
        Assert.Equal(2, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}' AND ArtifactType = 0"));
        var (uploaded, document) = await UploadVersionAsync(_ba, v1, "SRS v2.txt", Encoding.UTF8.GetBytes(P2V2));
        Assert.Equal(201, uploaded);
        return (projectId, v1, document!["versions"]![1]!["sourceId"]!.GetValue<string>());
    }

    private async Task<int> ArtifactChecksumAsync(string projectId) => await _host.ScalarAsync(
        "SELECT CHECKSUM_AGG(CHECKSUM(Id, Code, Status, CurrentVersion, ISNULL(ApprovedVersion, -1), DataJson, Title)) " +
        $"FROM Artifacts WHERE ProjectId = '{projectId}'");

    [Fact]
    public async Task Processing_stages_and_compares_v2_through_the_api_and_changes_no_artifact()
    {
        var (projectId, _, v2) = await ExtractedProjectWithV2Async();
        var artifactsBefore = await ArtifactChecksumAsync(projectId);
        var countBefore = await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}'");
        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, P2V2Response);

        Assert.Equal(403, (await _reviewer.PostAsync($"/api/requirement-sources/{v2}/process-version")).Status); // writers only
        var (status, comparison) = await _ba.PostAsync($"/api/requirement-sources/{v2}/process-version");

        Assert.True(status == 200, comparison?.ToJsonString());
        var summary = comparison!["summary"]!;
        Assert.Equal((1, 1, 1, 0, 0), (summary["new"]!.GetValue<int>(), summary["modified"]!.GetValue<int>(), summary["unchanged"]!.GetValue<int>(),
            summary["removed"]!.GetValue<int>(), summary["uncertain"]!.GetValue<int>()));
        Assert.Equal(2, comparison["status"]!.GetValue<int>()); // Processed
        Assert.Equal(3, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsStagedRequirements WHERE VersionSourceId = '{v2}'"));
        // Phase 3: the two differences wait for the BA; the unchanged requirement needs no decision.
        Assert.Equal(2, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE VersionSourceId = '{v2}' AND ReviewStatus = 0"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE VersionSourceId = '{v2}' AND ReviewStatus = 4"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM AIExecutions WHERE OperationType = 'SrsVersionExtraction' AND InputReference = '{v2}'"));

        // No artifact created or changed.
        Assert.Equal(countBefore, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}'"));
        Assert.Equal(artifactsBefore, await ArtifactChecksumAsync(projectId));

        // Read-only comparison: the same, for a reviewer; refused to a developer.
        var (read, again) = await _reviewer.GetAsync($"/api/requirement-sources/{v2}/comparison");
        Assert.Equal(200, read);
        Assert.Equal(3, again!["changes"]!.AsArray().Count);
        Assert.Equal(403, (await _dev.GetAsync($"/api/requirement-sources/{v2}/comparison")).Status);
        Assert.Equal(404, (await _outsider.GetAsync($"/api/requirement-sources/{v2}/comparison")).Status);

        // A retry of a processed version is refused and adds nothing.
        var prompts = _host.Ai.UserPrompts.Count;
        Assert.Equal(409, (await _ba.PostAsync($"/api/requirement-sources/{v2}/process-version")).Status);
        Assert.Equal(prompts, _host.Ai.UserPrompts.Count);
        Assert.Equal(3, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsStagedRequirements WHERE VersionSourceId = '{v2}'"));
    }

    [Fact]
    public async Task Two_concurrent_process_requests_run_the_comparison_once()
    {
        var (_, _, v2) = await ExtractedProjectWithV2Async();
        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, P2V2Response);
        var prompts = _host.Ai.UserPrompts.Count;

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => _ba.PostAsync($"/api/requirement-sources/{v2}/process-version")));

        Assert.Single(results, r => r.Status == 200);
        Assert.All(results.Where(r => r.Status != 200), r => Assert.Equal(409, r.Status));
        Assert.Equal(prompts + 1, _host.Ai.UserPrompts.Count); // one AI call: the losers never got past the claim
        Assert.Equal(3, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsStagedRequirements WHERE VersionSourceId = '{v2}'"));
        Assert.Equal(3, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE VersionSourceId = '{v2}'"));
    }

    [Fact]
    public async Task A_failed_comparison_leaves_no_staging_records_failed_and_succeeds_on_retry()
    {
        var (projectId, _, v2) = await ExtractedProjectWithV2Async();
        var artifactsBefore = await ArtifactChecksumAsync(projectId);
        _host.Ai.ThrowOnceWhenPromptContains(ExtractionMarker, new InvalidOperationException("Simulated provider outage."));

        var (failed, _) = await _ba.PostAsync($"/api/requirement-sources/{v2}/process-version");

        Assert.NotEqual(200, failed);
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE Id = '{v2}' AND ProcessingStatus = 3 AND ProcessingError LIKE 'The comparison did not finish%'"));
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsStagedRequirements WHERE VersionSourceId = '{v2}'"));
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE VersionSourceId = '{v2}'"));
        Assert.Equal(artifactsBefore, await ArtifactChecksumAsync(projectId));

        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, P2V2Response);
        var (retried, comparison) = await _ba.PostAsync($"/api/requirement-sources/{v2}/process-version");
        Assert.True(retried == 200, comparison?.ToJsonString());
        Assert.Equal(3, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsStagedRequirements WHERE VersionSourceId = '{v2}'"));
        Assert.Equal(artifactsBefore, await ArtifactChecksumAsync(projectId));
    }

    [Fact]
    public async Task The_database_refuses_duplicate_staging_and_a_second_change_for_one_artifact_and_cascades_with_the_project()
    {
        var (projectId, _, v2) = await ExtractedProjectWithV2Async();
        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, P2V2Response);
        Assert.Equal(200, (await _ba.PostAsync($"/api/requirement-sources/{v2}/process-version")).Status);

        // A second staged row with an existing key, and a second change for an already matched artifact: refused.
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(
            "INSERT INTO SrsStagedRequirements (Id, VersionSourceId, ProjectId, Kind, StagingKey, Title, PayloadJson, CreatedAt) " +
            $"SELECT NEWID(), VersionSourceId, ProjectId, Kind, StagingKey, Title, PayloadJson, CreatedAt FROM SrsStagedRequirements WHERE VersionSourceId = '{v2}' AND StagingKey = 'id:GUI-VS-01'"));
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(
            "INSERT INTO SrsRequirementChanges (Id, VersionSourceId, ProjectId, Kind, ExistingArtifactId, MatchBasis, IdChanged, Reworded, Explanation, ReviewStatus, CreatedAt) " +
            $"SELECT TOP 1 NEWID(), VersionSourceId, ProjectId, 1, ExistingArtifactId, 'id', 0, 0, 'x', 0, CreatedAt FROM SrsRequirementChanges WHERE VersionSourceId = '{v2}' AND ExistingArtifactId IS NOT NULL"));
        Assert.Equal(3, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsStagedRequirements WHERE VersionSourceId = '{v2}'"));

        var admin = await _host.LoginAsync(TestHost.AdminEmail, TestHost.AdminPassword);
        var (deleted, body) = await admin.SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}");
        Assert.True(deleted == 204, body?.ToJsonString());
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsStagedRequirements WHERE ProjectId = '{projectId}'"));
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE ProjectId = '{projectId}'"));
    }

    [Fact]
    public async Task A_withdrawn_version_cannot_be_processed_and_a_processing_one_cannot_be_withdrawn()
    {
        var (_, _, v2) = await ExtractedProjectWithV2Async();
        Assert.Equal(200, (await _ba.PostAsync($"/api/requirement-sources/{v2}/withdraw-version", new { reason = "wrong file" })).Status);
        var prompts = _host.Ai.UserPrompts.Count;

        var (status, body) = await _ba.PostAsync($"/api/requirement-sources/{v2}/process-version");

        Assert.Equal(409, status);
        Assert.Contains("withdrawn", body!["detail"]!.GetValue<string>());
        Assert.Equal(prompts, _host.Ai.UserPrompts.Count);
    }

    // Batched runs (POST .../ai-runs) with batch mode ON, so the version guard - not "batch mode is disabled" - answers.
    [Fact]
    public async Task A_batched_run_cannot_be_started_on_a_later_version()
    {
        await using var host = new TestHost(settings: new Dictionary<string, string>
        {
            ["OriginalDocuments:RootPath"] = _root,
            ["Ai:Groq:MaxBatchedRunParts"] = "80",
        });
        var ba = await host.RegisterAsync("BusinessAnalyst");
        var (_, project) = await ba.PostAsync("/api/projects", new { name = "Batch guard (synthetic)", description = "d" });
        var projectId = Id(project);
        var (_, created) = await PostFileAsync(ba, $"/api/projects/{projectId}/requirement-sources/upload", "SRS.pdf", V1);
        var v1 = Id(created);
        var v2 = (await UploadVersionAsync(ba, v1, "v2.pdf", V2)).Body!["versions"]![1]!["sourceId"]!.GetValue<string>();

        foreach (var operation in new[] { "analyze", "generate" })
        {
            var (status, body) = await ba.PostAsync($"/api/requirement-sources/{v2}/ai-runs", new { operation });
            Assert.True(status == 409, $"{operation}: {status} {body?.ToJsonString()}");
            Assert.Contains("later version of an SRS document", body!["detail"]!.GetValue<string>());
        }

        Assert.Empty(host.Ai.UserPrompts);
        Assert.Equal(0, await host.ScalarAsync($"SELECT COUNT(*) FROM AiChunkRuns WHERE RequirementSourceId = '{v2}'"));

        // Control: version 1 is not refused by the version guard (whatever the batch planner then decides).
        var (v1Status, v1Body) = await ba.PostAsync($"/api/requirement-sources/{v1}/ai-runs", new { operation = "analyze" });
        Assert.DoesNotContain("later version of an SRS document", v1Body?.ToJsonString() ?? string.Empty);
        Assert.NotEqual(500, v1Status);
    }

    // ---- what only the database enforces ---------------------------------------------------------

    [Fact]
    public async Task The_database_refuses_a_second_pending_version_a_reused_number_and_inconsistent_version_columns()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);
        var v2 = (await UploadVersionAsync(_ba, v1, "v2.pdf", V2)).Body!["versions"]![1]!["sourceId"]!.GetValue<string>();

        string Insert(int? version, int? status, string? group = null) =>
            "INSERT INTO RequirementSources (Id, ProjectId, SourceType, RawText, CreatedByUserId, CreatedAt, DocumentGroupId, VersionNumber, ProcessingStatus) " +
            $"VALUES (NEWID(), '{projectId}', 2, 'x', 'test', SYSUTCDATETIME(), {(group is null ? "NULL" : $"'{group}'")}, " +
            $"{version?.ToString() ?? "NULL"}, {status?.ToString() ?? "NULL"})";

        // One pending version per document (V2 is Uploaded): a V3 that is also pending is refused.
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(Insert(3, 0, v1)));
        // Version numbers are unique per document.
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(Insert(2, 2, v1)));
        // The check constraint: a group without a number or status, a number below 2, or a number without a group.
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(Insert(null, null, v1)));
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(Insert(1, 2, v1)));
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(Insert(2, null)));
        // The foreign key: a version of a document that does not exist.
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(Insert(2, 2, Guid.NewGuid().ToString())));
        // An earlier version cannot be deleted from under a later one.
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync($"DELETE FROM RequirementSourceFiles WHERE RequirementSourceId = '{v1}'; DELETE FROM RequirementSources WHERE Id = '{v1}'"));

        Assert.Equal(2, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE ProjectId = '{projectId}'"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE Id = '{v2}' AND ProcessingStatus = 0"));
    }

    [Fact]
    public async Task Two_concurrent_uploads_create_at_most_one_new_version()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            UploadVersionAsync(_ba, v1, $"v2-{i}.pdf", Pdf("1. Visits", $"VS-01 Variant {i} of the visit list."))));

        Assert.Single(results, r => r.Status == 201);
        Assert.All(results.Where(r => r.Status != 201), r => Assert.Equal(409, r.Status));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE DocumentGroupId = '{v1}'"));
        Assert.Equal(2, await _host.ScalarAsync("SELECT COUNT(*) FROM RequirementSourceFiles"));
        Assert.Equal(2, Directory.GetFiles(_root, "*.bin", SearchOption.AllDirectories).Length); // losers' files removed
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_versions_too()
    {
        var projectId = await ProjectAsync();
        var v1 = await UploadV1Async(projectId);
        Assert.Equal(201, (await UploadVersionAsync(_ba, v1, "v2.pdf", V2)).Status);

        // Project deletion is Administrator-only (ProjectsController.Delete).
        var admin = await _host.LoginAsync(TestHost.AdminEmail, TestHost.AdminPassword);
        var (deleted, body) = await admin.SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}");

        Assert.True(deleted == 204, body?.ToJsonString());
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE ProjectId = '{projectId}'"));
    }

    // ---- phase 3: BA review of a compared version (synthetic documents, scripted AI) -----------------------------

    private async Task<(string ProjectId, string V1, string V2, JsonNode Comparison)> ComparedAsync(string? v2Text = null, string? v2Response = null)
    {
        var projectId = await ProjectAsync();
        var (_, created) = await PostFileAsync(_ba, $"/api/projects/{projectId}/requirement-sources/upload", "SRS.txt", Encoding.UTF8.GetBytes(P2V1));
        var v1 = Id(created);
        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, P2V1Response);
        Assert.Equal(200, (await _ba.PostAsync($"/api/requirement-sources/{v1}/generate-requirements")).Status);
        var (uploaded, document) = await UploadVersionAsync(_ba, v1, "SRS v2.txt", Encoding.UTF8.GetBytes(v2Text ?? P2V2));
        Assert.Equal(201, uploaded);
        var v2 = document!["versions"]![1]!["sourceId"]!.GetValue<string>();
        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, v2Response ?? P2V2Response);
        var (processed, comparison) = await _ba.PostAsync($"/api/requirement-sources/{v2}/process-version");
        Assert.True(processed == 200, comparison?.ToJsonString());
        return (projectId, v1, v2, comparison!);
    }

    private static string ChangeId(JsonNode comparison, string originalId) =>
        comparison["changes"]!.AsArray().Single(c => (c!["latestOriginalId"]?.GetValue<string>() ?? c["previousOriginalId"]?.GetValue<string>()) == originalId)!["id"]!.GetValue<string>();

    private static Task<(int Status, JsonNode? Body)> DecideAsync(ApiUser user, string v2, string changeId, int decision, string? comment = null, Guid? requestId = null) =>
        user.PostAsync($"/api/requirement-sources/{v2}/changes/{changeId}/decision", new { decision, comment, requestId = requestId ?? Guid.NewGuid() });

    private async Task<string?> TextAsync(string sql)
    {
        await using var conn = await _host.OpenVerifiedConnectionAsync();
        await using var cmd = conn.CreateCommand(sql);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    private async Task<string> UserIdAsync(ApiUser user) => (await TextAsync($"SELECT Id FROM AspNetUsers WHERE Email = '{user.Email}'"))!;

    private async Task<string> ArtifactIdAsync(string projectId, string originalId) =>
        (await TextAsync($"SELECT CAST(Id AS nvarchar(36)) FROM Artifacts WHERE ProjectId = '{projectId}' AND JSON_VALUE(DataJson, '$.OriginalId') = '{originalId}' AND Status <> 4"))!;

    [Fact]
    public async Task The_review_through_the_api_follows_roles_option_a_and_moves_the_baseline_only_when_complete()
    {
        var (projectId, v1, v2, comparison) = await ComparedAsync();
        var vs02 = await ArtifactIdAsync(projectId, "GUI-VS-02");
        var baId = await UserIdAsync(_ba);
        // GUI-VS-02 was approved before V2 (by the reviewer; the BA extracted it).
        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}/status", new { status = 3, version = 1 })).Status);
        Assert.Equal(2, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE VersionSourceId = '{v2}' AND ReviewStatus = 0"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE VersionSourceId = '{v2}' AND ReviewStatus = 4")); // unchanged: no decision

        // Roles: a reviewer or developer cannot decide changes; a non-member sees nothing.
        var modified = ChangeId(comparison, "GUI-VS-02");
        Assert.Equal(403, (await DecideAsync(_reviewer, v2, modified, 0)).Status);
        Assert.Equal(403, (await DecideAsync(_dev, v2, modified, 0)).Status);
        Assert.Equal(404, (await DecideAsync(_outsider, v2, modified, 0)).Status);
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE VersionSourceId = '{v2}'"));

        // Option A: the revision is under review; the approved version stays recorded. A repeat is answered, not re-decided.
        var requestId = Guid.NewGuid();
        var (accepted, result) = await DecideAsync(_ba, v2, modified, 0, "Phone number confirmed.", requestId);
        Assert.True(accepted == 200, result?.ToJsonString());
        Assert.False(result!["replayed"]!.GetValue<bool>());
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE Id = '{vs02}' AND Status = 2 AND ApprovedVersion = 1 AND CurrentVersion = 2"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM ArtifactVersions WHERE ArtifactId = '{vs02}' AND VersionNumber = 2 AND DataSnapshotJson LIKE '%phone number%'"));
        Assert.Equal(1, await _host.ScalarAsync(
            $"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{modified}' AND ReviewerUserId = '{baId}' AND ReviewerRole = 'BusinessAnalyst' " +
            $"AND Comment = 'Phone number confirmed.' AND VersionNumber = 2 AND Decision = 0 AND ResultArtifactId = '{vs02}' AND ResultVersion = 2 AND RequestId = '{requestId}'"));
        var (repeated, again) = await DecideAsync(_ba, v2, modified, 0, "Phone number confirmed.", requestId);
        Assert.Equal(200, repeated);
        Assert.True(again!["replayed"]!.GetValue<bool>());
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{modified}'"));
        Assert.Equal(409, (await DecideAsync(_ba, v2, modified, 1, "changed my mind")).Status);

        // The BA who accepted it cannot approve the revision; the reviewer can.
        Assert.Equal(403, (await _ba.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}/status", new { status = 3, version = 2 })).Status);
        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}/status", new { status = 3, version = 2 })).Status);
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE Id = '{vs02}' AND Status = 3 AND ApprovedVersion = 2"));

        // New: a draft by the BA, under the document; V1 stays the baseline until it is approved.
        var (added, created) = await DecideAsync(_ba, v2, ChangeId(comparison, "GUI-RO-01"), 0);
        Assert.True(added == 200, created?.ToJsonString());
        var ro01 = created!["decision"]!["resultArtifactId"]!.GetValue<string>();
        Assert.Equal(1, await _host.ScalarAsync(
            $"SELECT COUNT(*) FROM Artifacts WHERE Id = '{ro01}' AND Status = 1 AND RequirementSourceId = '{v1}' AND CreatedByUserId = '{baId}' AND JSON_VALUE(DataJson, '$.OriginalPassage.SourceId') = '{v2}'"));
        var (_, versions) = await _ba.GetAsync($"/api/requirement-sources/{v1}/versions");
        Assert.Equal((2, 1), (versions!["latestComparedVersionNumber"]!.GetValue<int>(), versions["activeBaselineVersionNumber"]!.GetValue<int>()));

        Assert.Equal(200, (await _ba.SendAsync(HttpMethod.Patch, $"/api/artifacts/{ro01}/status", new { status = 2 })).Status);
        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{ro01}/status", new { status = 3, version = 1 })).Status);
        (_, versions) = await _ba.GetAsync($"/api/requirement-sources/{v1}/versions");
        Assert.Equal((2, 2), (versions!["latestComparedVersionNumber"]!.GetValue<int>(), versions["activeBaselineVersionNumber"]!.GetValue<int>()));
        Assert.True(versions["versions"]![1]!["review"]!["complete"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Concurrent_decisions_on_one_change_record_exactly_one_and_create_one_requirement()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync();
        var change = ChangeId(comparison, "GUI-RO-01");

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => DecideAsync(_ba, v2, change, i % 2 == 0 ? 0 : 1, "reason")));

        Assert.Single(results, r => r.Status == 200);
        Assert.All(results.Where(r => r.Status != 200), r => Assert.Equal(409, r.Status));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{change}'"));
        var accepted = results.Single(r => r.Status == 200).Body!["decision"]!["decision"]!.GetValue<int>() == 0;
        Assert.Equal(accepted ? 1 : 0, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}' AND JSON_VALUE(DataJson, '$.OriginalId') = 'GUI-RO-01'"));
    }

    [Fact]
    public async Task The_same_request_sent_several_times_at_once_is_decided_once()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync();
        var change = ChangeId(comparison, "GUI-RO-01");
        var requestId = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DecideAsync(_ba, v2, change, 0, null, requestId)));

        Assert.All(results, r => Assert.True(r.Status == 200, r.Body?.ToJsonString()));
        Assert.Single(results, r => !r.Body!["replayed"]!.GetValue<bool>());
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{change}'"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}' AND JSON_VALUE(DataJson, '$.OriginalId') = 'GUI-RO-01'"));
        // The database itself refuses a second row with that request id.
        await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(
            "INSERT INTO SrsChangeDecisions (Id, ChangeId, VersionSourceId, ProjectId, VersionNumber, Decision, Resolution, FromStatus, ToStatus, ReviewerUserId, ReviewerRole, DecidedAt, RequestId) " +
            $"SELECT NEWID(), ChangeId, VersionSourceId, ProjectId, VersionNumber, 1, 0, 0, 2, ReviewerUserId, ReviewerRole, DecidedAt, RequestId FROM SrsChangeDecisions WHERE RequestId = '{requestId}'"));
    }

    [Fact]
    public async Task A_decision_is_refused_when_the_requirement_was_edited_after_the_comparison_and_a_race_never_loses_an_update()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync();
        var vs02 = await ArtifactIdAsync(projectId, "GUI-VS-02");
        var modified = ChangeId(comparison, "GUI-VS-02");

        Assert.Equal(200, (await _ba.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}", new { title = "Edited after the comparison" })).Status);
        var (refused, body) = await DecideAsync(_ba, v2, modified, 0);
        Assert.Equal(409, refused);
        Assert.Contains("changed since the comparison", body!.ToJsonString());
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{modified}'"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE Id = '{modified}' AND ReviewStatus = 0"));

        // Two real EF contexts: a decision's save made from the artifact as read loses to an edit saved in between.
        AiReap.Infrastructure.Persistence.AiReapDbContext Context() => new(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<AiReap.Infrastructure.Persistence.AiReapDbContext>().UseSqlServer(_host.ConnectionString).Options);
        await using var deciding = Context();
        await using var editing = Context();
        var change = await deciding.SrsRequirementChanges.SingleAsync(c => c.Id == Guid.Parse(modified));
        var asRead = await deciding.Artifacts.SingleAsync(a => a.Id == Guid.Parse(vs02));
        var other = await editing.Artifacts.SingleAsync(a => a.Id == Guid.Parse(vs02));
        other.Title = "Edited again";
        other.CurrentVersion += 1;
        await editing.SaveChangesAsync();
        change.ReviewStatus = AiReap.Domain.Enums.ChangeReviewStatus.Accepted;
        asRead.CurrentVersion += 1;
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() => deciding.SaveChangesAsync());
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE Id = '{modified}' AND ReviewStatus = 0"));

        // And two contexts deciding the same change from Pending: the second save is refused by the status token.
        await using var first = Context();
        await using var second = Context();
        var a = await first.SrsRequirementChanges.SingleAsync(c => c.Id == Guid.Parse(modified));
        var b = await second.SrsRequirementChanges.SingleAsync(c => c.Id == Guid.Parse(modified));
        a.ReviewStatus = AiReap.Domain.Enums.ChangeReviewStatus.Rejected;
        b.ReviewStatus = AiReap.Domain.Enums.ChangeReviewStatus.Accepted;
        await first.SaveChangesAsync();
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE Id = '{modified}' AND ReviewStatus = 2"));
    }

    private const string P3V2 = "1. Visit list\nID Requirement Priority\nGUI-VS-01 A nurse shall see the day's visits in time order.\nM\nGUI-RO-01 The planner shall propose the shortest visiting order.\nS\n";

    private static readonly string P3V2Response = Response(
        Fr("GUI-VS-01", "A nurse shall see the day's visits in time order.", "M"),
        Fr("GUI-RO-01", "The planner shall propose the shortest visiting order.", "S"));

    [Fact]
    public async Task A_removed_requirement_is_retired_only_after_a_reviewer_approves_and_stays_traceable_but_inactive()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync(P3V2, P3V2Response);
        var vs02 = await ArtifactIdAsync(projectId, "GUI-VS-02");
        Assert.Equal(1, comparison["summary"]!["removed"]!.GetValue<int>());
        var removed = ChangeId(comparison, "GUI-VS-02");
        var reviewerId = await UserIdAsync(_reviewer);
        // Something downstream of it, linked.
        var storyId = Guid.NewGuid();
        await _host.ExecuteAsync(
            "INSERT INTO Artifacts (Id, ProjectId, ArtifactType, Code, Title, Status, Origin, DataJson, CurrentVersion, CreatedByUserId, CreatedAt, UpdatedAt) " +
            $"VALUES ('{storyId}', '{projectId}', 3, 'US-001', 'Story', 3, 1, '{{}}', 1, '{reviewerId}', SYSUTCDATETIME(), SYSUTCDATETIME()); " +
            "INSERT INTO ArtifactRelationships (Id, SourceArtifactId, TargetArtifactId, RelationshipType, CreatedAt) " +
            $"VALUES (NEWID(), '{storyId}', '{vs02}', 0, SYSUTCDATETIME())");

        Assert.Equal(200, (await DecideAsync(_ba, v2, removed, 0, "Dropped from the SRS.")).Status);
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE Id = '{vs02}' AND Status <> 7")); // only proposed
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE Id = '{removed}' AND ReviewStatus = 6"));

        // The proposer (also the requirement's author here) cannot approve it; a developer cannot; the reviewer can.
        Assert.Equal(403, (await DecideAsync(_ba, v2, removed, 3)).Status);
        Assert.Equal(403, (await DecideAsync(_dev, v2, removed, 3)).Status);
        var (retired, body) = await DecideAsync(_reviewer, v2, removed, 3, "Agreed.");
        Assert.True(retired == 200, body?.ToJsonString());

        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE Id = '{vs02}' AND Status = 7"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM ArtifactVersions WHERE ArtifactId = '{vs02}' AND Status = 7 AND Reason LIKE 'Retired: removed in SRS version 2%'"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM ArtifactRelationships WHERE TargetArtifactId = '{vs02}'")); // traceability kept
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM ArtifactImpactNotices WHERE SourceArtifactId = '{vs02}' AND AffectedArtifactId = '{storyId}' AND AcknowledgedAt IS NULL"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE Id = '{storyId}' AND Status = 3 AND CurrentVersion = 1")); // never changed
        Assert.Equal(2, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{removed}'"));

        // History, not work: not edited, not reopened, marked in the matrix, out of the active scopes.
        Assert.Equal(409, (await _ba.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}", new { title = "x" })).Status);
        Assert.Equal(409, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}/status", new { status = 2 })).Status);
        var (_, matrix) = await _ba.GetAsync($"/api/projects/{projectId}/traceability-matrix");
        Assert.True(matrix!.AsArray().Single(r => string.Equals(r!["functionalRequirementId"]!.GetValue<string>(), vs02, StringComparison.OrdinalIgnoreCase))!["retired"]!.GetValue<bool>());
        Assert.Equal(200, (await _ba.GetAsync($"/api/projects/{projectId}/traceability-gaps")).Status);
        Assert.Equal(200, (await _ba.GetAsync($"/api/projects/{projectId}/dashboard")).Status);

        // Deleting the project removes the review records with it.
        var admin = await _host.LoginAsync(TestHost.AdminEmail, TestHost.AdminPassword);
        Assert.Equal(204, (await admin.SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}")).Status);
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ProjectId = '{projectId}'"));
    }

    [Fact]
    public async Task A_rejected_revision_of_an_approved_requirement_restores_its_approved_content()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync();
        var vs02 = await ArtifactIdAsync(projectId, "GUI-VS-02");
        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}/status", new { status = 3, version = 1 })).Status);
        Assert.Equal(200, (await DecideAsync(_ba, v2, ChangeId(comparison, "GUI-VS-02"), 0)).Status);

        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}/status", new { status = 4, comment = "Not agreed yet.", version = 2 })).Status);

        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM Artifacts WHERE Id = '{vs02}' AND Status = 3 AND ApprovedVersion = 1 AND CurrentVersion = 3 AND DataJson NOT LIKE '%phone number%'"));
        Assert.Equal(1, await _host.ScalarAsync($"SELECT COUNT(*) FROM ArtifactReviews WHERE ArtifactId = '{vs02}' AND Decision = 1 AND VersionNumber = 2"));
        var (_, after) = await _ba.GetAsync($"/api/requirement-sources/{v2}/comparison");
        Assert.Equal("rejectedByReviewer", after!["changes"]!.AsArray().Single(c => c!["latestOriginalId"]?.GetValue<string>() == "GUI-VS-02")!["outcome"]!.GetValue<string>());
    }

    // ---- Phase 4 (ADR-004): blocked comparison, impact and incremental generation through the API ----------------------

    [Fact]
    public async Task A_version_uploaded_during_review_is_not_compared_until_the_review_is_resolved_and_nothing_is_superseded()
    {
        var (_, v1, v2, comparison) = await ComparedAsync();
        var (uploaded, document) = await UploadVersionAsync(_ba, v1, "SRS v3.txt", Encoding.UTF8.GetBytes(P2V2 + "\nGUI-RO-02 The planner shall re-plan on delay."));
        Assert.Equal(201, uploaded); // uploading is allowed during the review
        var v3 = document!["versions"]![2]!["sourceId"]!.GetValue<string>();
        Assert.Equal(2, document["comparisonBlockers"]!.AsArray().Count);

        var (status, problem) = await _ba.PostAsync($"/api/requirement-sources/{v3}/process-version");
        Assert.Equal(409, status);
        Assert.Equal("srs_comparison_blocked", problem!["code"]!.GetValue<string>());
        var blockers = problem["blockers"]!.AsArray();
        Assert.Equal(2, blockers.Count);
        Assert.All(blockers, b => Assert.Equal("Business Analyst", b!["waitingFor"]!.GetValue<string>()));
        Assert.Contains("Version 3 cannot be compared yet", problem["detail"]!.GetValue<string>());
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM RequirementSources WHERE Id = '{v3}' AND ProcessingStatus <> 0")); // not claimed
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsRequirementChanges WHERE VersionSourceId = '{v2}' AND ReviewStatus = 5"));
        Assert.Equal(0, await _host.ScalarAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE VersionSourceId = '{v2}'"));

        // Resolved: both rejected with a reason - the version can be compared.
        Assert.Equal(200, (await DecideAsync(_ba, v2, ChangeId(comparison, "GUI-VS-02"), 1, "Keep the current wording.")).Status);
        Assert.Equal(200, (await DecideAsync(_ba, v2, ChangeId(comparison, "GUI-RO-01"), 1, "Not in scope.")).Status);
        var (_, versions) = await _ba.GetAsync($"/api/requirement-sources/{v1}/versions");
        Assert.Empty(versions!["comparisonBlockers"]!.AsArray());
    }

    [Fact]
    public async Task Impact_and_incremental_generation_through_the_api_follow_roles_confirmation_and_never_duplicate()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync();
        var checksum = await ArtifactChecksumAsync(projectId);

        // Impact: read-only, for roles that may read sources.
        var (impactStatus, impact) = await _ba.GetAsync($"/api/requirement-sources/{v2}/impact");
        Assert.True(impactStatus == 200, impact?.ToJsonString());
        Assert.Equal("modified", impact!["requirements"]!.AsArray().Single(r => r!["label"]!.GetValue<string>() == "GUI-VS-02")!["category"]!.GetValue<string>());
        Assert.Equal(403, (await _dev.GetAsync($"/api/requirement-sources/{v2}/impact")).Status);
        Assert.Equal(404, (await _outsider.GetAsync($"/api/requirement-sources/{v2}/impact")).Status);
        Assert.Equal(checksum, await ArtifactChecksumAsync(projectId));

        // A new requirement accepted and approved by a reviewer becomes eligible.
        var (_, created) = await DecideAsync(_ba, v2, ChangeId(comparison, "GUI-RO-01"), 0);
        var ro01 = created!["decision"]!["resultArtifactId"]!.GetValue<string>();
        var code = created["decision"]!["resultArtifactCode"]!.GetValue<string>();
        Assert.Equal(200, (await _ba.SendAsync(HttpMethod.Patch, $"/api/artifacts/{ro01}/status", new { status = 2 })).Status);
        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{ro01}/status", new { status = 3, version = 1 })).Status);

        var (previewStatus, plan) = await _ba.GetAsync($"/api/requirement-sources/{v2}/incremental-generation");
        Assert.True(previewStatus == 200, plan?.ToJsonString());
        var step = plan!["steps"]!.AsArray().Single(s => s!["requirementArtifactId"]!.GetValue<string>() == ro01 && s["kind"]!.GetValue<string>() == "UserStories")!;
        var request = new { stepKey = step["key"]!.GetValue<string>(), stepToken = step["token"]!.GetValue<string>(), confirmed = true };
        var path = $"/api/requirement-sources/{v2}/incremental-generation/steps";

        Assert.Equal(403, (await _reviewer.PostAsync(path, request)).Status);
        Assert.Equal(400, (await _ba.PostAsync(path, request with { confirmed = false })).Status);
        Assert.Equal(409, (await _ba.PostAsync(path, request with { stepToken = "stale" })).Status);

        _host.Ai.RespondOnceWhenPromptContains("Write user stories only for the one functional requirement",
            $$"""{"userStories":[{"title":"Plan the order","persona":"Nurse","valueStatement":"so that visits are on time","priority":"High","relatedRequirementCodes":["{{code}}"]}]}""");
        var (ran, result) = await _ba.PostAsync(path, request);
        Assert.True(ran == 200, result?.ToJsonString());
        Assert.Equal("created", result!["outcome"]!.GetValue<string>());
        var (again, repeat) = await _ba.PostAsync(path, request);
        Assert.Equal((200, "created", true), (again, repeat!["outcome"]!.GetValue<string>(), repeat["replayed"]!.GetValue<bool>())); // the original result
        Assert.Equal(1, await _host.ScalarAsync(
            $"SELECT COUNT(*) FROM Artifacts a JOIN ArtifactRelationships r ON r.SourceArtifactId = a.Id WHERE a.ProjectId = '{projectId}' AND a.ArtifactType = 3 " +
            $"AND a.Status = 0 AND r.TargetArtifactId = '{ro01}' AND r.RelationshipType = 0"));
    }

    // ---- Phase 5 (ADR-004): database-backed idempotency, across requests and API instances --------------------------------

    private async Task<int> CountAsync(string sql) => await _host.ScalarAsync(sql);

    [Fact]
    public async Task Identical_decisions_sent_at_once_all_receive_the_original_decision_in_repeated_rounds()
    {
        for (var round = 0; round < 3; round++)
        {
            var (projectId, _, v2, comparison) = await ComparedAsync();
            var change = ChangeId(comparison, "GUI-RO-01");
            var requestId = Guid.NewGuid();

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => DecideAsync(_ba, v2, change, 0, null, requestId)));

            Assert.All(results, r => Assert.True(r.Status == 200, $"round {round}: {r.Body?.ToJsonString()}"));
            Assert.Single(results, r => !r.Body!["replayed"]!.GetValue<bool>());
            Assert.Single(results.Select(r => r.Body!["decision"]!["id"]!.GetValue<string>()).Distinct());
            Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{change}'"));
            Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}' AND JSON_VALUE(DataJson, '$.OriginalId') = 'GUI-RO-01'"));
            Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM IdempotencyRecords WHERE Scope = 'srs-change-decision' AND [Key] = '{requestId:N}' AND Status = 1"));
        }
    }

    [Fact]
    public async Task Identical_decisions_handled_by_two_API_instances_are_decided_once_and_a_later_retry_is_answered_not_refused()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync();
        await using var second = new TestHost(existingDatabase: _host.DatabaseName);
        var baOnSecond = await second.LoginAsync(_ba.Email, TestHost.UserPassword);
        var change = ChangeId(comparison, "GUI-RO-01");
        var requestId = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => DecideAsync(i % 2 == 0 ? _ba : baOnSecond, v2, change, 0, null, requestId)));

        Assert.All(results, r => Assert.True(r.Status == 200, r.Body?.ToJsonString()));
        Assert.Single(results, r => !r.Body!["replayed"]!.GetValue<bool>());
        Assert.Single(results.Select(r => r.Body!["decision"]!["resultArtifactId"]!.GetValue<string>()).Distinct());
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{change}'"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}' AND JSON_VALUE(DataJson, '$.OriginalId') = 'GUI-RO-01'"));

        // A retry long after the original succeeded, on either instance: the original decision, never a 409.
        foreach (var user in new[] { _ba, baOnSecond })
        {
            var (status, body) = await DecideAsync(user, v2, change, 0, null, requestId);
            Assert.Equal(200, status);
            Assert.True(body!["replayed"]!.GetValue<bool>());
        }

        // The same request id for a different decision is refused, and changes nothing.
        Assert.Equal(409, (await DecideAsync(baOnSecond, v2, change, 1, "different", requestId)).Status);
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{change}'"));
    }

    [Fact]
    public async Task Identical_requests_whose_original_is_refused_all_receive_that_refusal_and_nothing_is_saved()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync();
        var vs02 = await ArtifactIdAsync(projectId, "GUI-VS-02");
        Assert.Equal(200, (await _ba.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}", new { title = "Edited after the comparison" })).Status);
        var change = ChangeId(comparison, "GUI-VS-02");
        var requestId = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DecideAsync(_ba, v2, change, 0, null, requestId)));

        Assert.All(results, r => Assert.Equal(409, r.Status));
        Assert.All(results, r => Assert.Contains("changed since the comparison", r.Body!["detail"]!.GetValue<string>()));
        Assert.Equal(0, await CountAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{change}'"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM IdempotencyRecords WHERE [Key] = '{requestId:N}' AND Status = 2 AND ErrorKind = 'conflict'"));
    }

    [Fact]
    public async Task A_claim_left_by_a_crashed_instance_is_taken_over_after_its_lease_and_decided_once()
    {
        var (projectId, _, v2, comparison) = await ComparedAsync();
        var change = ChangeId(comparison, "GUI-RO-01");
        var requestId = Guid.NewGuid();
        var userId = await UserIdAsync(_ba);
        var hash = IdempotencyStore.Hash(Guid.Parse(v2), Guid.Parse(change), SrsChangeDecisionKind.Accept, SrsChangeResolution.Default, null, userId);
        await _host.ExecuteAsync(
            "INSERT INTO IdempotencyRecords (Id, ProjectId, Scope, [Key], RequestHash, UserId, Status, Attempt, CreatedAt, UpdatedAt, LeaseExpiresAt) " +
            $"VALUES (NEWID(), '{projectId}', 'srs-change-decision', '{requestId:N}', '{hash}', '{userId}', 0, 1, DATEADD(minute, -10, SYSUTCDATETIME()), DATEADD(minute, -10, SYSUTCDATETIME()), DATEADD(minute, -8, SYSUTCDATETIME()))");

        var (status, body) = await DecideAsync(_ba, v2, change, 0, null, requestId);

        Assert.True(status == 200, body?.ToJsonString());
        Assert.False(body!["replayed"]!.GetValue<bool>());
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM IdempotencyRecords WHERE [Key] = '{requestId:N}' AND Status = 1 AND Attempt = 2"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM SrsChangeDecisions WHERE ChangeId = '{change}'"));
    }

    [Fact]
    public async Task The_database_refuses_a_second_claim_for_the_same_scope_and_key()
    {
        var projectId = await ProjectAsync();
        string Insert() =>
            "INSERT INTO IdempotencyRecords (Id, ProjectId, Scope, [Key], RequestHash, UserId, Status, Attempt, CreatedAt, UpdatedAt, LeaseExpiresAt) " +
            $"VALUES (NEWID(), '{projectId}', 'srs-change-decision', 'same-key', 'h', 'u', 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME())";
        await _host.ExecuteAsync(Insert());
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => _host.ExecuteAsync(Insert()));
        Assert.Contains("IX_IdempotencyRecords_Scope_Key", refused.ToString());
    }

    // A project whose new requirement GUI-RO-01 was accepted and approved by a reviewer: eligible for incremental generation.
    private async Task<(string ProjectId, string V1, string V2, string Fr, string Code)> ApprovedNewRequirementAsync()
    {
        var (projectId, v1, v2, comparison) = await ComparedAsync();
        var (_, created) = await DecideAsync(_ba, v2, ChangeId(comparison, "GUI-RO-01"), 0);
        var fr = created!["decision"]!["resultArtifactId"]!.GetValue<string>();
        Assert.Equal(200, (await _ba.SendAsync(HttpMethod.Patch, $"/api/artifacts/{fr}/status", new { status = 2 })).Status);
        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{fr}/status", new { status = 3, version = 1 })).Status);
        return (projectId, v1, v2, fr, created["decision"]!["resultArtifactCode"]!.GetValue<string>());
    }

    private static JsonNode Step(JsonNode plan, string fr, string kind) =>
        plan["steps"]!.AsArray().Single(s => s!["requirementArtifactId"]!.GetValue<string>() == fr && s["kind"]!.GetValue<string>() == kind)!;

    private static string StoryJson(string code) =>
        $$"""{"userStories":[{"title":"Plan the order","persona":"Nurse","valueStatement":"so that visits are on time","priority":"High","relatedRequirementCodes":["{{code}}"]}]}""";

    [Fact]
    public async Task A_generation_step_runs_once_across_two_API_instances_and_a_repeat_returns_the_original_result_without_AI()
    {
        var (projectId, _, v2, fr, code) = await ApprovedNewRequirementAsync();
        await using var second = new TestHost(existingDatabase: _host.DatabaseName);
        var baOnSecond = await second.LoginAsync(_ba.Email, TestHost.UserPassword);
        var (_, plan) = await _ba.GetAsync($"/api/requirement-sources/{v2}/incremental-generation");
        var step = Step(plan!, fr, "UserStories");
        var path = $"/api/requirement-sources/{v2}/incremental-generation/steps";
        _host.Ai.RespondOnceWhenPromptContains("(§12", StoryJson(code));
        second.Ai.RespondOnceWhenPromptContains("(§12", StoryJson(code));
        int StoryPrompts() => _host.Ai.UserPrompts.Concat(second.Ai.UserPrompts).Count(p => p.Contains("Write user stories only for the one functional requirement"));

        // Two different requests (two users' clicks, two instances) for the same step at the same moment.
        var first = Guid.NewGuid();
        var other = Guid.NewGuid();
        var results = await Task.WhenAll(
            _ba.PostAsync(path, new { stepKey = step["key"]!.GetValue<string>(), stepToken = step["token"]!.GetValue<string>(), confirmed = true, requestId = first }),
            baOnSecond.PostAsync(path, new { stepKey = step["key"]!.GetValue<string>(), stepToken = step["token"]!.GetValue<string>(), confirmed = true, requestId = other }));

        Assert.Equal(1, StoryPrompts());
        Assert.Single(results, r => r.Status == 200 && r.Body!["outcome"]!.GetValue<string>() == "created");
        Assert.All(results.Where(r => !(r.Status == 200 && r.Body!["outcome"]!.GetValue<string>() == "created")),
            r => Assert.True(r.Status == 409 || r.Body!["outcome"]!.GetValue<string>() == "alreadyDone", r.Body?.ToJsonString()));
        Assert.Equal(1, await CountAsync(
            $"SELECT COUNT(*) FROM Artifacts a JOIN ArtifactRelationships r ON r.SourceArtifactId = a.Id WHERE a.ProjectId = '{projectId}' AND a.ArtifactType = 3 AND r.TargetArtifactId = '{fr}'"));

        // The winning request repeated, on the OTHER instance: its original result (what it created), no AI call.
        var winner = results[0].Status == 200 && results[0].Body!["outcome"]!.GetValue<string>() == "created" ? (Id: first, Body: results[0].Body!) : (Id: other, Body: results[1].Body!);
        var repeatOn = winner.Id == first ? baOnSecond : _ba;
        var (status, repeat) = await repeatOn.PostAsync(path, new { stepKey = step["key"]!.GetValue<string>(), stepToken = step["token"]!.GetValue<string>(), confirmed = true, requestId = winner.Id });
        Assert.Equal(200, status);
        Assert.True(repeat!["replayed"]!.GetValue<bool>());
        Assert.Equal("created", repeat["outcome"]!.GetValue<string>());
        Assert.Equal(winner.Body["createdCodes"]!.ToJsonString(), repeat["createdCodes"]!.ToJsonString());
        Assert.Equal(1, StoryPrompts());
        Assert.Equal(0, await CountAsync($"SELECT COUNT(*) FROM IdempotencyRecords WHERE ProjectId = '{projectId}' AND Scope = 'srs-incremental-step-lock' AND Status = 0")); // released
    }

    [Fact]
    public async Task A_failed_step_retried_with_the_same_request_generates_only_the_criteria_still_missing()
    {
        var (projectId, v1, v2, fr, _) = await ApprovedNewRequirementAsync();
        var stories = new[] { Guid.NewGuid(), Guid.NewGuid() };
        for (var i = 0; i < stories.Length; i++)
        {
            await _host.ExecuteAsync(
                "INSERT INTO Artifacts (Id, ProjectId, ArtifactType, Code, Title, Priority, Status, Origin, RequirementSourceId, DataJson, CurrentVersion, CreatedByUserId, CreatedAt, UpdatedAt) " +
                $"VALUES ('{stories[i]}', '{projectId}', 3, 'US-90{i + 1}', N'Synthetic story {i + 1}', 2, 0, 1, '{v1}', N'{{}}', 1, 'seed', SYSUTCDATETIME(), SYSUTCDATETIME()); " +
                $"INSERT INTO ArtifactRelationships (Id, SourceArtifactId, TargetArtifactId, RelationshipType, CreatedAt) VALUES (NEWID(), '{stories[i]}', '{fr}', 0, SYSUTCDATETIME())");
        }

        var (_, plan) = await _ba.GetAsync($"/api/requirement-sources/{v2}/incremental-generation");
        var step = Step(plan!, fr, "AcceptanceCriteria");
        var request = new { stepKey = step["key"]!.GetValue<string>(), stepToken = step["token"]!.GetValue<string>(), confirmed = true, requestId = Guid.NewGuid() };
        var path = $"/api/requirement-sources/{v2}/incremental-generation/steps";
        int CriteriaPrompts() => _host.Ai.UserPrompts.Count(p => p.Contains("Synthetic story"));
        async Task<int> CriteriaOf(Guid story) => await CountAsync(
            $"SELECT COUNT(*) FROM ArtifactRelationships r JOIN Artifacts a ON a.Id = r.SourceArtifactId WHERE r.TargetArtifactId = '{story}' AND a.ArtifactType = 4");

        // The first story's criteria are generated, then the AI fails on the second.
        _host.Ai.RespondOnceWhenPromptContains("(§13", """{"acceptanceCriteria":[{"title":"Shown","given":"","when":"","then":"The order is shown","kind":"positive"}]}""");
        _host.Ai.FailOnceWhenPromptContains("(§13");
        var (failed, _) = await _ba.PostAsync(path, request);
        Assert.NotEqual(200, failed);
        Assert.Equal((1, 0), (await CriteriaOf(stories[0]), await CriteriaOf(stories[1])));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM IdempotencyRecords WHERE [Key] = '{request.requestId:N}' AND Status = 2"));

        // Retried with the same request: only the second story is generated for.
        var (retried, body) = await _ba.PostAsync(path, request);
        Assert.True(retried == 200, body?.ToJsonString());
        Assert.Equal(3, CriteriaPrompts());
        Assert.Equal(1, await CriteriaOf(stories[0]));
        Assert.True(await CriteriaOf(stories[1]) >= 1);

        // And repeated once more: the original result, no AI call.
        var (again, repeat) = await _ba.PostAsync(path, request);
        Assert.Equal(200, again);
        Assert.True(repeat!["replayed"]!.GetValue<bool>());
        Assert.Equal(3, CriteriaPrompts());
    }

    // ---- Phase 5: the whole workflow end to end through the API (synthetic documents, disposable database) -------------

    private const string E2EV1 = "1. Visit list\nID Requirement Priority\nGUI-VS-01 A nurse shall see the day's visits in time order.\nM\n" +
        "GUI-VS-02 Each visit shall show the patient address.\nM\nGUI-VS-03 The planner shall export a weekly route report.\nS\n";
    private const string E2EV2 = "1. Visit list\nID Requirement Priority\nGUI-VS-01 A nurse shall see the day's visits in time order.\nM\n" +
        "GUI-VS-02 Each visit shall show the patient address and phone number.\nM\nGUI-RO-01 The planner shall propose the shortest visiting order.\nS\n" +
        "GUI-RO-02 The planner shall re-plan the day when a visit is delayed.\nS\n";

    [Fact]
    public async Task End_to_end_upload_compare_decide_approve_baseline_impact_generate_trace_and_lifecycle()
    {
        var projectId = await ProjectAsync();
        var path = $"/api/projects/{projectId}";

        // 1. Version 1 extracted the normal way; its requirements approved by the reviewer; downstream work traced to them.
        var (_, created) = await PostFileAsync(_ba, $"{path}/requirement-sources/upload", "SRS.txt", Encoding.UTF8.GetBytes(E2EV1));
        var v1 = Id(created);
        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, Response(
            Fr("GUI-VS-01", "A nurse shall see the day's visits in time order.", "M"), Fr("GUI-VS-02", "Each visit shall show the patient address.", "M"),
            Fr("GUI-VS-03", "The planner shall export a weekly route report.", "S")));
        Assert.Equal(200, (await _ba.PostAsync($"/api/requirement-sources/{v1}/generate-requirements")).Status);
        var vs01 = (await ArtifactIdAsync(projectId, "GUI-VS-01")).ToLowerInvariant();
        var vs02 = (await ArtifactIdAsync(projectId, "GUI-VS-02")).ToLowerInvariant();
        var vs03 = (await ArtifactIdAsync(projectId, "GUI-VS-03")).ToLowerInvariant();
        foreach (var fr in new[] { vs01, vs02, vs03 })
        {
            Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{fr}/status", new { status = 3, version = 1 })).Status);
        }

        string Seed(string id, int type, string code, string target, int relationship, bool fromTarget = false) =>
            "INSERT INTO Artifacts (Id, ProjectId, ArtifactType, Code, Title, Priority, Status, Origin, RequirementSourceId, DataJson, CurrentVersion, ApprovedVersion, CreatedByUserId, CreatedAt, UpdatedAt) " +
            $"VALUES ('{id}', '{projectId}', {type}, '{code}', N'{code} (synthetic)', 2, 3, 1, '{v1}', N'{{}}', 1, 1, 'seed', DATEADD(day, -2, SYSUTCDATETIME()), DATEADD(day, -2, SYSUTCDATETIME())); " +
            $"INSERT INTO ArtifactRelationships (Id, SourceArtifactId, TargetArtifactId, RelationshipType, CreatedAt) VALUES (NEWID(), '{(fromTarget ? target : id)}', '{(fromTarget ? id : target)}', {relationship}, DATEADD(day, -2, SYSUTCDATETIME()));";
        var (us1, us2, us3, ac2, tc1, tc2) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        await _host.ExecuteAsync(
            Seed(us1, 3, "US-801", vs01, 0) + Seed(tc1, 10, "TC-801", vs01, 2, fromTarget: true) +
            Seed(us2, 3, "US-802", vs02, 0) + Seed(ac2, 4, "AC-802", us2, 0) + Seed(tc2, 10, "TC-802", vs02, 2, fromTarget: true) +
            Seed(us3, 3, "US-803", vs03, 0));
        async Task<string?> Checksum(string where) => await TextAsync(
            "SELECT STRING_AGG(CAST(Code + ':' + CAST(Status AS nvarchar(5)) + ':' + CAST(CurrentVersion AS nvarchar(5)) + ':' + ISNULL(CAST(ApprovedVersion AS nvarchar(5)), '-') + ':' + " +
            "CAST(CHECKSUM(DataJson, Title) AS nvarchar(20)) AS nvarchar(max)), ' ') WITHIN GROUP (ORDER BY Code) " +
            $"FROM Artifacts WHERE ProjectId = '{projectId}' AND {where}");
        var existingIds = await TextAsync($"SELECT STRING_AGG(CHAR(39) + CAST(Id AS nvarchar(36)) + CHAR(39), ',') FROM Artifacts WHERE ProjectId = '{projectId}'");
        // Every artifact that existed before, except the two the version legitimately changes (revision, retirement).
        var untouched = $"Id IN ({existingIds}) AND Id NOT IN ('{vs02}', '{vs03}')";
        var untouchedBefore = await Checksum(untouched);
        var linksBefore = await TextAsync($"SELECT STRING_AGG(CAST(r.Id AS nvarchar(36)), ',') WITHIN GROUP (ORDER BY r.Id) FROM ArtifactRelationships r JOIN Artifacts a ON a.Id = r.SourceArtifactId WHERE a.ProjectId = '{projectId}'");
        var historyIds = await TextAsync($"SELECT STRING_AGG(CHAR(39) + CAST(v.Id AS nvarchar(36)) + CHAR(39), ',') FROM ArtifactVersions v JOIN Artifacts a ON a.Id = v.ArtifactId WHERE a.ProjectId = '{projectId}'");
        async Task<string?> History() => await TextAsync(
            $"SELECT CAST(CHECKSUM_AGG(CHECKSUM(Id, ArtifactId, VersionNumber, DataSnapshotJson, Title, Status)) AS nvarchar(20)) FROM ArtifactVersions WHERE Id IN ({historyIds})");
        var historyBefore = await History();
        var reviewsBefore = await CountAsync($"SELECT COUNT(*) FROM ArtifactReviews r JOIN Artifacts a ON a.Id = r.ArtifactId WHERE a.ProjectId = '{projectId}'");

        // 2. Version 2 uploaded and compared.
        var (uploaded, document) = await UploadVersionAsync(_ba, v1, "SRS v2.txt", Encoding.UTF8.GetBytes(E2EV2));
        Assert.Equal(201, uploaded);
        var v2 = document!["versions"]![1]!["sourceId"]!.GetValue<string>();
        _host.Ai.RespondOnceWhenPromptContains(ExtractionMarker, Response(
            Fr("GUI-VS-01", "A nurse shall see the day's visits in time order.", "M"), Fr("GUI-VS-02", "Each visit shall show the patient address and phone number.", "M"),
            Fr("GUI-RO-01", "The planner shall propose the shortest visiting order.", "S"), Fr("GUI-RO-02", "The planner shall re-plan the day when a visit is delayed.", "S")));
        var (processed, comparison) = await _ba.PostAsync($"/api/requirement-sources/{v2}/process-version");
        Assert.True(processed == 200, comparison?.ToJsonString());
        string Kind(string id) => comparison!["changes"]!.AsArray().Single(c => (c!["latestOriginalId"]?.GetValue<string>() ?? c["previousOriginalId"]?.GetValue<string>()) == id)!["kind"]!.GetValue<int>().ToString();
        Assert.Equal(("0", "1", "3", "2", "2"), (Kind("GUI-VS-01"), Kind("GUI-VS-02"), Kind("GUI-VS-03"), Kind("GUI-RO-01"), Kind("GUI-RO-02")));
        async Task<int> Baseline() => (await _ba.GetAsync($"/api/requirement-sources/{v1}/versions")).Body!["activeBaselineVersionNumber"]!.GetValue<int>();
        async Task<JsonNode> Plan() => (await _ba.GetAsync($"/api/requirement-sources/{v2}/incremental-generation")).Body!;
        Assert.Equal(1, await Baseline());

        // Impact before any decision: VS-02's story, criterion and test (direct / indirect); nothing modified.
        var (_, impact) = await _ba.GetAsync($"/api/requirement-sources/{v2}/impact");
        var vs02Impact = impact!["requirements"]!.AsArray().Single(r => r!["label"]!.GetValue<string>() == "GUI-VS-02")!;
        Assert.Equal("US-802,AC-802,TC-802".Split(',').Order(), vs02Impact["affected"]!.AsArray().Select(a => a!["code"]!.GetValue<string>()).Order());
        Assert.False(vs02Impact["affected"]!.AsArray().Single(a => a!["code"]!.GetValue<string>() == "AC-802")!["direct"]!.GetValue<bool>());
        Assert.Empty((await Plan())["steps"]!.AsArray()); // nothing reviewed: nothing to generate

        // 3. BA decisions: accept the modification, the new RO-01 and the removal; reject RO-02. Still not generated for.
        Assert.Equal(200, (await DecideAsync(_ba, v2, ChangeId(comparison!, "GUI-VS-02"), 0)).Status);
        var (_, ro01Decision) = await DecideAsync(_ba, v2, ChangeId(comparison!, "GUI-RO-01"), 0);
        var ro01 = ro01Decision!["decision"]!["resultArtifactId"]!.GetValue<string>();
        var ro01Code = ro01Decision["decision"]!["resultArtifactCode"]!.GetValue<string>();
        Assert.Equal(200, (await DecideAsync(_ba, v2, ChangeId(comparison!, "GUI-RO-02"), 1, "Out of scope for this release.")).Status);
        Assert.Equal(200, (await DecideAsync(_ba, v2, ChangeId(comparison!, "GUI-VS-03"), 0, "Reports move to phase 2.")).Status);
        var afterDecisions = await Plan();
        Assert.Empty(afterDecisions["steps"]!.AsArray()); // unreviewed: the draft, the revision and the retirement wait for a reviewer
        Assert.Equal(1, await Baseline());

        // 4. Reviewer approvals - the baseline moves only with the last one.
        Assert.Equal(200, (await _ba.SendAsync(HttpMethod.Patch, $"/api/artifacts/{ro01}/status", new { status = 2 })).Status);
        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{ro01}/status", new { status = 3, version = 1 })).Status);
        Assert.Equal(1, await Baseline());
        Assert.Equal(200, (await _reviewer.SendAsync(HttpMethod.Patch, $"/api/artifacts/{vs02}/status", new { status = 3, version = 2 })).Status);
        Assert.Equal(1, await Baseline());
        Assert.Equal(200, (await DecideAsync(_reviewer, v2, ChangeId(comparison!, "GUI-VS-03"), 3, "Agreed.")).Status);
        Assert.Equal(2, await Baseline());
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM Artifacts WHERE Id = '{vs03}' AND Status = 7"));

        // 5. Incremental generation: only the approved new RO-01 and the approved revision of VS-02.
        var plan = await Plan();
        Assert.Equal(new[] { ro01, vs02 }.Order(), plan["eligible"]!.AsArray().Select(e => e!["artifactId"]!.GetValue<string>()).Order());
        Assert.Contains(plan["excluded"]!.AsArray(), x => x!["label"]!.GetValue<string>() == "GUI-RO-02" && x["reason"]!.GetValue<string>().StartsWith("Rejected"));
        var steps = plan["steps"]!.AsArray().Select(st => st!).ToList();
        Assert.Equal(new[] { $"{ro01}:UserStories", $"{ro01}:AcceptanceCriteria", $"{ro01}:TestCases", $"{vs02}:TestCases" }.Order(),
            steps.Select(st => $"{st["requirementArtifactId"]!.GetValue<string>()}:{st["kind"]!.GetValue<string>()}").Order());
        Assert.DoesNotContain(steps, st => st["requirementArtifactId"]!.GetValue<string>() is var r && (r == vs01 || r == vs03));

        _host.Ai.RespondOnceWhenPromptContains("(§12", StoryJson(ro01Code));
        var ordered = steps.OrderBy(st => st["kind"]!.GetValue<string>() switch { "UserStories" => 0, "AcceptanceCriteria" => 1, _ => 2 }).ToList();
        var requests = ordered.Select(st => new { stepKey = st["key"]!.GetValue<string>(), stepToken = st["token"]!.GetValue<string>(), confirmed = true, requestId = Guid.NewGuid() }).ToList();
        foreach (var request in requests)
        {
            var (status, result) = await _ba.PostAsync($"/api/requirement-sources/{v2}/incremental-generation/steps", request);
            Assert.True(status == 200 && result!["outcome"]!.GetValue<string>() == "created", result?.ToJsonString());
        }

        var generated = await CountAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}' AND CreatedAt > DATEADD(minute, -5, SYSUTCDATETIME()) AND ArtifactType IN (3, 4, 10)");
        Assert.True(generated >= 4);
        Assert.Equal(0, await CountAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}' AND CreatedAt > DATEADD(minute, -5, SYSUTCDATETIME()) AND ArtifactType IN (3, 4, 10) AND (Status <> 0 OR ApprovedVersion IS NOT NULL)"));
        Assert.Empty((await Plan())["steps"]!.AsArray());

        // Repeats of every request: the original results, no AI call, no duplicate.
        var prompts = _host.Ai.UserPrompts.Count;
        foreach (var request in requests)
        {
            var (status, result) = await _ba.PostAsync($"/api/requirement-sources/{v2}/incremental-generation/steps", request);
            Assert.True(status == 200 && result!["replayed"]!.GetValue<bool>(), result?.ToJsonString());
        }

        Assert.Equal(prompts, _host.Ai.UserPrompts.Count);
        Assert.Equal(generated, await CountAsync($"SELECT COUNT(*) FROM Artifacts WHERE ProjectId = '{projectId}' AND CreatedAt > DATEADD(minute, -5, SYSUTCDATETIME()) AND ArtifactType IN (3, 4, 10)"));

        // 6. Existing approved artifacts, evidence, links, history and approvals intact (only VS-02 revised, VS-03 retired).
        Assert.Equal(untouchedBefore, await Checksum(untouched));
        var linksNow = (await TextAsync($"SELECT STRING_AGG(CAST(r.Id AS nvarchar(36)), ',') FROM ArtifactRelationships r JOIN Artifacts a ON a.Id = r.SourceArtifactId WHERE a.ProjectId = '{projectId}'"))!.Split(',').ToHashSet();
        Assert.Subset(linksNow, linksBefore!.Split(',').ToHashSet());
        Assert.Equal(historyBefore, await History()); // every earlier version row byte-for-byte unchanged
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM Artifacts WHERE Id = '{vs02}' AND Status = 3 AND ApprovedVersion = 2 AND CurrentVersion = 2"));
        Assert.True(await CountAsync($"SELECT COUNT(*) FROM ArtifactReviews r JOIN Artifacts a ON a.Id = r.ArtifactId WHERE a.ProjectId = '{projectId}'") >= reviewsBefore);
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM ArtifactVersions WHERE ArtifactId = '{vs02}' AND VersionNumber = 1 AND DataSnapshotJson NOT LIKE '%phone number%'")); // approved v1 kept

        // 7. Traceability: the new FR and the revision carry the generated work; the retired FR keeps its row and links.
        var (matrixStatus, matrix) = await _ba.GetAsync($"{path}/traceability-matrix");
        Assert.Equal(200, matrixStatus);
        JsonNode Row(string id) => matrix!.AsArray().Single(r => r!["functionalRequirementId"]!.GetValue<string>() == id)!;
        Assert.NotEmpty(Row(ro01)["userStories"]!.AsArray());
        Assert.NotEmpty(Row(ro01)["testCases"]!.AsArray());
        Assert.True(Row(vs02)["testCases"]!.AsArray().Count >= 2); // TC-802 kept, plus tests for the revision
        Assert.Contains(Row(vs02)["testCases"]!.AsArray(), t => t!["code"]!.GetValue<string>() == "TC-802");
        Assert.True(Row(vs03)["retired"]!.GetValue<bool>());
        Assert.Contains(Row(vs03)["userStories"]!.AsArray(), t => t!["code"]!.GetValue<string>() == "US-803");
        Assert.Single(Row(vs01)["userStories"]!.AsArray()); // unchanged requirement: nothing generated

        // 8. Lifecycle checks still evaluate for the project.
        var (lifecycleStatus, lifecycle) = await _ba.GetAsync($"{path}/lifecycle");
        Assert.True(lifecycleStatus == 200, lifecycle?.ToJsonString());
        Assert.NotEmpty(lifecycle!["exitChecks"]!.AsArray());
    }
}
